# When the page does not load completely

The window, the phone's page and the pairing page are made of many files. The browser gives up every request in flight
when the computer's network changes (Wi-Fi moves to another access point, a laptop is docked), even for a server on the
same computer. One missing module used to leave the page blank until it was reloaded by hand.

The installed window is not exposed to this for its own files: it is served from the app's folder by the window itself
(`PackagedResourceServer`, a custom scheme answered in the process), so no request leaves the computer. The phone's page,
the pairing page, a browser on the web host, and the development window served by Vite are.

**Start-up files** are guarded by `public/load-guard.js`, a small plain script that is first in each page:

1. It asks again for what did not arrive: three times, after 0.3, 1 and 3 seconds. Files that did arrive are not
   requested again.
2. Then it reloads the page, once.
3. Then it says that the page could not be loaded, with a **Reload** button. When the browser reports that it is online
   again, the page reloads by itself once more. There is never a third automatic reload in a row.

The dev server writes the script into the page itself, because as a file it can be lost with the others. The built pages
still ask for it: the web host's policy forbids scripts written into a page. Lost there, the page stays blank.

The count of reloads is kept for the tab and cleared when the page starts. If it cannot be kept, the page does not
reload by itself.

**Parts loaded when first needed** (the editor, the terminal, Markdown, diagrams, widgets) go through `loadWithRetry`
(`lib/utils/load-retry.ts`): the same three tries, the next one held back while the browser says it is offline. After
that the part shows its own error, and opening it again asks again. A new `import()` that the user waits for belongs
behind `lazyModule` or `loadWithRetry`.

A file that arrives but fails while it runs is not asked for again: that is a bug, and it is reported as one.
