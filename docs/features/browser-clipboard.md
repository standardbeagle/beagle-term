# The clipboard in a browser panel

A site you open in a BeagleTerm browser panel can use the clipboard like this:

| What you do | What happens |
|---|---|
| Press the page's own **Copy** button | It copies. Nothing is asked. |
| Press **Ctrl+V** in the page | It pastes, on every site. There is no setting for it. |
| Press the page's own **Paste** button | The first time it is refused, and the panel says which site tried. Choose **Allow for this site** and press Paste again. |

## Allow for this site

Your choice is for one site: its scheme, host and port, for example `https://notes.example`. It does not pass to

- another site the panel goes to, also when that is another port or subdomain of the same host,
- a frame from another site inside the page.

An allowed site reads the clipboard only just after you pressed something in its page. While you work in a terminal beside it, it
gets nothing, also when the page takes the focus by itself.

On Linux and macOS the web view does not tell BeagleTerm for certain that you pressed something. There an allowed site gets the
clipboard only while the mouse is on its page, and a page the mouse rests on may now and then read it without a press. A Paste button pressed
with the keyboard gets nothing when the mouse is elsewhere. Ctrl+V works.

**✕** closes the bar. The page is then quiet until you press something in it again.

**Settings > General > Browser** lists the sites you allowed. **Remove** takes the choice back, also in other open windows.

`bctl browser` has no command that allows a site, so an agent that drives a panel cannot answer for you.

## Good to know

- Everything that runs in an allowed page can read the clipboard while you are in it. That includes a command an agent sends to the
  page with `bctl browser eval`. Allow a site only when you would paste into it anyway.
- The same goes for frames of the allowed site inside its own page.
- On an `http://` address, whoever can change the traffic on the way can change the page too. Prefer `https://`.
- A program that runs on your computer as you can read your clipboard without any of this.
- A page on `localhost`, or on a port forwarded from another machine, is known by its address only. When another app is served on
  the same port later, it has the same permission.
- A page gets text, not pictures or files. Ctrl+V gives it whatever the clipboard holds.
- A page cannot open a window of its own from a panel. A link in it that would open one opens in the panel. When a page
  asks for an empty window, as some sign-ins do, the panel says so and offers **Open in system browser**.
- A remote screen inside a page (noVNC, for example) has its own clipboard, and this does not change it.

## How it works

The web view itself never gives a page permission to read. Its permission would belong to the address of the panel's local proxy, which another
site can have later. The page's `navigator.clipboard.readText` and `read` ask BeagleTerm's window instead. The window checks that the
question comes from the site the panel shows now, looks up your choice, reads the clipboard, checks both again, and answers that
page only. What the clipboard holds is never logged. The states are in
[panel-clipboard-permission](../states/panel-clipboard-permission.md).
