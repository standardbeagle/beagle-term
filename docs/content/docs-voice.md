# How BeagleTerm sounds

This is the voice rule for BeagleTerm's docs and product films. If you're a person or an AI model writing, rewriting, or judging a page or a script in this repository, you're aiming for one developer talking to another in American English, without marketing polish or lecturing.

When you need to know which pages exist, what their addresses are, or which keywords they target, look in `docs/content/ia-and-content-plan.md`. Whenever that plan and this page disagree on wording or on what leads a page, this page is the rule.

## Who you're talking to

Most people who land on a page or a film have only ever worked with one prompt in one window, so you can't assume they've used tmux, know what a session server is, or recognize our feature names. The first time a BeagleTerm concept comes up, say what it is in plain words before you ask them to use it.

## How to write

Clipped fragments like "One line. No setup. Just works." kill the phrasing and read like an ad, so talk to the reader instead of writing copy. Use whole sentences, contractions, and connecting words, the way you'd explain something to a teammate at their desk.

Readers follow steps much faster when they know why they're running a command or clicking a button, so give them the reason and context before the first step or click. When you point to something on screen or in a terminal, name the real thing—the button label, the command, or the count—instead of waving at "everything", "the changes", or "it works".

Nothing breaks trust faster than hiding a caveat at the bottom of a page, so put every limit right beside the claim it limits, in the same calm tone. Don't claim more than was actually checked, and only quote numbers that came from a real run or test. When you rewrite an existing page, leave its address, working code samples, warnings, and stated limits intact.

## Stories and films

A list of features gives a reader no reason to care, so shape each page or film around a story with a point of view. When a doc page and a film cover the same feature, they should tell the same story with the same example and the same words, so someone moving between them doesn't have to relearn the setup.

Because a film often gets shared on its own, muted or not, to someone who's never heard of BeagleTerm, open on motion with enough context to say what we're looking at. From there, follow a clear arc: a hook with a turn in it, a beat of backstory on why the problem happens or who it hurts, two to four short plain-spoken asides about what's on screen, and a payoff that resolves the opening. Describe what the viewer sees and what should have happened, explain causes in plain words, and show live proof at the moment you make a claim. If you change a line in a finished film, re-record the footage so the picture stays paced to the voice.

## Words we use

One concept needs one name across the app, the docs, and the films, so pull domain words from `docs/domain-dictionary.md`. Write the product name as "BeagleTerm" and its command-line tool as `bctl`. Call the program that holds your sessions a "session server" in the user guide and in films, and keep "daemon" for the developer docs. Because closing a tab leaves its work running, call a closed tab "detached", and use "Shut down" only for the action that ends work.

Fleet, projects, and the Inbox are beta, so don't make headline claims or films about them; whenever a page has to mention one, say "beta" plainly. In a film's spoken line, call the AI "your coding assistant", "Claude", or "the AI", and never say "agent", because spoken aloud it sounds like the name of our other product, agnt. On written pages, "coding agent" is fine.

| Avoid | Say instead |
| --- | --- |
| daemon (in the user guide or a film) | session server |
| agent (in a spoken film line) | your coding assistant, Claude, or the AI |
| close or kill (for ending a desktop) | Shut down (closing a tab detaches it) |
| PTY, execution history | terminal, command history |
| everything, the changes, it works | the real button, command, or count |
| seamless, powerful, effortlessly | what the feature actually does |

## Before and after

Each pair is rewritten in this voice without adding extra claims, and when the old line gets a fact wrong, the rewrite corrects it on the way.

- **Old film line:** "The terminals never lived in the window. A session server owns them."
  **After:** "Those terminals didn't actually live inside the window, because a session server is what owns them."
- **README.md:** "**Install.** One line, no admin rights, no prerequisites; run it again to upgrade."
  **After:** "It takes one line to install with no admin rights, and when you're ready to upgrade, you just run it again. On Windows there are no prerequisites, while Linux needs WebKitGTK 4.1 for the window."
- **persistence.md:** "BeagleTerm follows the tmux model. A session server (the daemon) owns PTY sessions, agent chats, desktop layout, and execution history. The window is a client that attaches and detaches."
  **After:** "Your window doesn't own your work in BeagleTerm; it's just a client that attaches and detaches. A session server owns your terminals, coding-agent chats, desktop layout, and command history."
- **README.md:** "**Remoting to WSL and SSH hosts.** `/wsl` and `/workspace user@host` open sessions served by a daemon on that machine. BeagleTerm uploads the daemon the first time and redeploys it when the app changes. Remote hosts must be Linux x64."
  **After:** "When you want to work on a WSL or SSH host, run `/wsl` or `/workspace user@host` to open sessions on a session server running there. BeagleTerm uploads the session server the first time and redeploys it when the app changes. Hosts that run a session server have to be Linux x64, though you can still reach other hosts with `/ssh` or PowerShell Remoting tabs."
- **landing.mjs:** "Commands that return objects render as grids you can sort, filter and group inline, with selected rows bound to `$sel`. Each line is tried as bash first through PsBash, then PowerShell."
  **After:** "When a command returns objects, BeagleTerm shows them in a grid you can sort, filter, and group right in place, and binds the rows you pick to `$sel`. It tries each line as bash first through PsBash, then falls back to PowerShell."

## What the user said

31 December 2026, on the pilot (README, landing page, guide start page, first session, persistence, and the films
"Reopen the app, and your build is further along" and "More than one prompt in one window"):

- All five pages and both films were approved as shown, with no changes asked for. They are the reference for the rest.
- The pages go out before their films. A film waits for the release that has what it shows.
- Finished films live in their own public repository, `standardbeagle/beagle-term-media`, in 1080p; the site build
  fetches one pinned commit.
