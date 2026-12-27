# Evidence: nine tasks in the `/claude` panel and in a terminal

A script played the user. It did each task once in the panel and once with Claude Code in a terminal. Both sides ran
the same Claude Code version (2.1.358), the same model (Haiku), the same prompts and equal copies of an invented
project, with no personal settings, and both asked before edits. The answers come from a real model, so their wording
and the number of approvals differ a little between the sides.

How to read it:

- Lines that start with a time tell what the user did (`USER`) or what the script noted. Times count from the opening
  of the page. In the panel, the first seconds go into opening a new desktop; the log says when the work starts.
- Every heading with a number is a screenshot, followed by the text on the screen at that moment. For the panel this
  is the text of the whole chat, also the part that is scrolled out of view. Labels of the header stand on one line,
  separated by `|`; a value in square brackets is what a list shows as chosen. For the terminal it is the visible screen.
- `[message box: ...]` and `[keyboard focus: ...]` tell what is in the panel's message box and where the keyboard is.
- Long answers are shortened, and the text says where. Choices in lists are left out of the accessibility trees.
- Clicks by the script are its own choice. Where it matters, one approval in task 1 was reached with the keyboard only.
- Typing and waiting times of the script are not a person's. Compare steps, not seconds.
- In plan mode the model line showed Sonnet in the panel although Haiku was chosen.
- Task 5, panel: the second long answer ended by itself just before the extra message was sent, so that message did
  not have to wait. An extra picture from an earlier run of the same task (older BeagleTerm commit, same panel code
  path) shows a message that did wait: a row "1 queued" with the text and the buttons Edit, Remove, "Send now" and
  "New thread".
- Task 6: yesterday's session was a real one, dated back 26 hours. Claude's automatic notes were off on both sides.
- Task 9 is mocked: real Claude Code, talking to a stand-in server that answers with an expired sign-in (401) and then
  a used-up limit (429).
- Recordings exist for all of this, but you do not get them.
