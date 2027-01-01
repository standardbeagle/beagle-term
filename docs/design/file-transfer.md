# Files into every agent window and every question

Status: design of 2026-12-26. Built: steps 1 to 4. Step 5 has run on Linux and Windows (section 10).

## 1. One path

A file that is pasted, dropped or attached goes to the computer the agent runs on, and the agent is given its path there.
Every window uses the same three parts:

1. **The window** takes the files and shows them: name, size, progress, cancel, and an error with Retry. It decides nothing else.
2. **`attachToHost`** (`lib/utils/host-file-transfer.ts`) sends one file in slices over `files:upload*`. It alone knows how to go on after a lost
   connection.
3. **The session server on the agent's host** (`PasteRpcHandler.Files`, `paste.file*`) decides the folder, the name, whether there is room, and how the
   path is typed.

`sessionManagerId` names the host, as for every other request. This computer, WSL, SSH, a named instance and a host behind another are one case.

## 2. What the agent gets

| Window | Given to the agent |
|---|---|
| Terminal | the path, quoted by the host, as one paste |
| Chats (`/claude`, `/acp`, also `/acp copilot`) | the message, then a list `Attached files:` with each path, name and size |
| Questions | the answer, with `files: [{ path, name, type, size }]` (step 2) |

The chats use paths because every agent reads files, and because the message can then wait in the daemon's queue, start a thread or be put back in the
composer without a second format. Known limit: an agent that asks before it reads outside its project asks for these files too.

## 3. Rules

- **Nothing goes to the agent before the file is whole.** Send waits until every file is complete, and says what it waits for.
- **No half files.** Slices go to `.upload.part`; the file gets its name when every byte has arrived.
- **No size cap.** A transfer stops for a full disk (256 MB always stay free), a cancel, a source that changed, or a connection that stays lost.
- **A lost connection is not a failure.** The window asks the host how far the upload is (`paste.fileStatus`) and goes on from there, for about two
  minutes; then it says so, and Retry goes on from the same place. A host whose session server was replaced has forgotten the upload: it starts again.
- **Once, not twice.** A slice counts only at the exact offset, and the end can be asked again: it answers with the same file.
- **A picture beside text.** The text is pasted. The picture is offered: "The clipboard also holds a picture: Attach".
- **Pasted text is kept whole, at any length.** It goes to the terminal as one input. While the link is away, or the program is late, it waits
  in the window and nothing of it is refused. The note shows its first 4,096 characters and counts the rest (`typing-queue.ts`).
- **Files stay with their chat.** They are kept in its session, so another desktop or pane shows the same list, and a chat that reconnects still has them.
  Closing the chat gives them up.
- **A terminal gets each path once.** What arrives while the terminal is being moved, or is behind another pane, is typed when it is
  drawn again. When its program ends, files that were not typed are given up. A file that fails holds back no other.
- **The agent's computer or none.** While the session of a chat is not known, an upload waits. It never goes to this computer instead.
- **How long files stay.** As long as the agent they were given to runs, and 30 days after they were last written, read or held by one. The
  session server looks once a day. An agent that is started again and goes on with its conversation counts as a new one: it still finds the
  files, but one that it does not read goes 30 days after the earlier one was last seen running. Time in which the computer is off counts. A full virus scan
  reads every file and counts as a read too, so it can put the end off by up to 30 days each time; quick scans were not seen to. An unfinished upload goes after a day, or after ten idle minutes
  when the host needs its place (16 at once).
- **Who holds a file is not recorded.** An older window doesn't say it, and one agent hands a path on to another. The session server
  keeps a file while any terminal or chat runs that began before the file came, or up to a day after. A terminal that stays open for months therefore keeps
  what came in that time. A program that began later keeps nothing, and
  neither do add-ons and services that BeagleTerm itself keeps running. While a new session server does not have all the terminals of the one before it, everything stays.

## 4. Safety

- The folder is the session server's own: `<data>/pasted-files/`, open to this user only. The sender never names a folder.
- The name is reduced to letters, digits, `.`, `_` and `-`, at most 200 bytes, never hidden, never a Windows device name. Each file has a folder of its
  own, so nothing is overwritten.
- An upload is addressed by 128 random bits, given only to the one who started it.
- Slices are measured before they are decoded, and may not pass the declared size. The size is checked against the free disk at the start and at
  every slice; at the start, what other running uploads still need counts as taken.
- A phone needs **Transfer files**. The desktop window needs nothing more than its connection.
- In a message the file's own name is quoted, without control characters: a name cannot add a line of its own.
- A file is data. It never approves anything.

## 5. Files on questions (step 2)

The user can drop, paste, or choose files on a question: a card, an interview, or a page that asks. This works in the window and on the
phone. An answer carries upload ids, not paths. The session server that holds the question turns them into files, so nobody can name a path
that was never uploaded. If the asking agent runs on another host, the files go to that host.

An upload names its question when it begins: `paste.fileBegin {name, size, for, type}`. `for` is `post:<post id>` or
`surface:<owner process id>/<surface id>#<round>`. The round is empty for a page that is not an interview. Each round of an interview is
another question. Only the answer to that question takes the file. The reply has `forAnswer: true`. Without it, a window attaches nothing,
because an older session server takes the answer and silently drops its files.

`post.answer` and `surface.action` take `files: [{uploadId, question?}]`, at most 32. Ids are used when the answer arrives and are never
stored or passed on: anyone with an id can delete the file. The answer is sent when all its files are complete, and stays a draft when one
fails. If a file is gone, the answer is refused (`files-gone`) and the other files stay with the draft. A file is an answer by itself, also
to a question that takes no text.

A finished upload is forgotten after a day and when the session server is replaced, but a draft can be older. A `.upload.json` record lies
beside the file with a hash of the id. It is set aside before the answer is given and removed after: an id never deletes a file that an
agent may have.

Inside the answer, files travel in its values under the reserved key `attachedFiles`. Whatever keeps, mails, or returns an answer keeps
them too, and an older `bctl` passes them on in the values. A client that sends that key itself is refused.

The asking program gets `files: [{path, name, size, type, question}]`. On the command line, `bctl` prints one `file: <path>` line for each
on stderr. A program whose question protocol knows only choices and text gets the paths as lines of its text. The name is the one the file
has on the host (section 4), not the original one. The type comes from the sender and is only shown.

On a phone, attaching needs the Transfer files permission as well as the permission to answer.

**An agent can ask for a file:** a notice's `question.files` is `true`, or the kinds it can use (`.pdf`, `image/*`, `application/pdf`; at most
16). The card says so, and the file picker offers those kinds. A file of another kind is not uploaded, and the session server refuses an
answer that has one; the draft keeps its files. A file whose type nobody knows is not refused for its type. The kind goes by the name and the
type the sender gives, so it helps the user and proves nothing. With no options and `freeText: false`, only a file answers. An older session
server ignores `files`, or refuses a question that only a file answers; `bctl` then says why. An interview and a program's own question
cannot name kinds yet; they take files all the same.

## 6. A file for a place the user names (`/upload`)

This is no attachment: the user says where the file goes. It takes the same way to the host (`paste.file*`), sent by the window's backend
(`HostFileUpload`), which goes on after a lost connection as `attachToHost` does. One more request puts it in its place:

`file.place {path, name, size?, uploadId?, sessionManagerId?}` answers with the absolute path.

- **Asked first without an upload.** It then writes nothing and says where the file would go. A path that can't be used or written to,
  too little room, and a session server too old for this are known before the first byte is sent. The later steps name that absolute
  path, so a `cd` meanwhile changes nothing.
- **It writes as `file.write` does:** the same reading of the path, no pipe or device, through a link, with the permissions the file had. The new
  file is copied beside the old one and takes its place in one step.
- **A folder takes the file under its name.** Such a name is one plain name, or it is refused.
- **A cancel gives the upload up**, and that ends a copy that is under way. The staged copy also goes after success and
  failure. `paste.fileBegin {toPlace: true}` marks it, so one whose sender went away is
  cleared away with the first upload after a day, not after 30.
- **For a moment the host holds the file twice**, once staged and once at its place. The first request counts
  that when both seem to be on one disk (the same free bytes).
- **A source that changes while it is sent is not placed**, also one that only gets longer: the host would get parts of two versions.
- **Asked again, it does not copy again.** The file may have been edited since. When the session server was replaced before it answered,
  nobody knows whether the file is there: the upload stops and says so.
- Only an upload begun with `toPlace` can be placed: never a file of a question or a chat.

`/sync up`, and files and folders chosen in the system's dialog, go through the transport (`ITreeUploader`). They have no size cap either.

## 7. Files and folders dropped into a folder

Files dropped on a listing go into the folder it shows; a drop with a folder in it, on a console, goes into the console's directory. The
page learns no path of what is dropped, only its content. So it sends one upload: a plain tar of everything that was dropped, put
together while it is sent (`lib/utils/dropped-tree.ts`). One upload goes on after a lost connection as a single file does, and keeps empty folders.

`file.placeTree {path, size?, uploadId?, sessionManagerId?}` unpacks it and answers with `{path, files, bytes}`.

- **Asked first without an upload**, as `file.place`. The folder has to exist.
- **The whole archive is judged before anything is written.** One bad entry refuses all of it: something that is no plain file or folder,
  a name that leaves the folder or that this disk can't hold, two entries of one name (also `a` and `A` where the folder's disk takes them for one),
  a link on the way, or a folder where a file should go.
- **Nothing is written through a link below the folder.** Each path is looked at again right before it is written. Known limit: someone else
  who may write to the folder can still win the instant between that look and the write.
- **Each file is replaced in one step**, and one that is there keeps its permissions. A new file gets the usual ones: a page does not see
  what may be run. Files that are there and were not dropped stay.
- **A cancel or a fault in the middle** leaves the files that are whole by then, and a fault says how many. The upload stays on the host, and Retry
  goes on after the last one; dismissing the transfer removes the upload. After a cancel the console says that files may be in place.
- **Asked again, it does not write again**, as `file.place`. Once the host was asked to unpack, the window never sends the files again by itself:
  when the session server was replaced meanwhile, it says that it doesn't know what is in place. Retry after that, or after a cancel, sends all of it. An upload goes into one folder only.
- **That computer or none.** After a reconnect the upload goes on only through a session on the same host.
- **Only the desktop window can ask.** A phone has no such request.

## 8. Steps

1. The chats, on this computer and on a remote host.
2. Questions: cards, interviews and pages, in the window and on the phone.
3. Terminals, listings, docked and split panes move to this path, and the old copies go. `/upload` lost its 50 MB cap (section 6).
   Nothing in the window sends `paste.saveImage` any more; the session server keeps it for windows older than 11 December 2026.
   The end of each transfer is shown where it was started. A listing shows what was uploaded from it: those rows join the output of a
   command that has ended, which is not run again.
4. Files stay as long as the agent they were given to runs (section 3).
5. The table window x host x content, run on Linux and Windows.

## 9. Models

- [`file-upload`](../states/file-upload.md): one upload on the host, with lost replies.
- [`file-kept`](../states/file-kept.md): how long an attached file stays.
- [`file-place`](../states/file-place.md): an uploaded file takes the place the user named.
- [`folder-place`](../states/folder-place.md): dropped files are put into a folder, one after the other.
- [`chat-attachment`](../states/chat-attachment.md): one file in a chat, from the drop to the message.
- [`terminal-file`](../states/terminal-file.md): one file on a terminal, from the drop until its path is typed.
- [`phone-send`](../states/phone-send.md): files sent from the phone as one send, with Cancel and Retry.
- [`question-file`](../states/question-file.md): one file on an answer, until the question is over.
- [`work-file`](../states/work-file.md): one file on the Add work form, until the item is added, on the host that gets it.

## 10. The table: window x host x content

What a test has shown, and nothing else. State of 2026-12-27, on Linux; the WSL column on Windows. "Not checked" means that no test shows it, not that it fails.

**Terminals** (`file-table.spec.ts`). Every content below was put into every place, on every host. Each file was read back on that host and
compared with what was sent.

| Place | This computer | SSH host | Host behind another | WSL |
|---|---|---|---|---|
| In front | works | works | works | works |
| Back from the dock | works | works | works | works |
| A full-screen program | works | works | works | works |
| In a split, also dropped on the pane that is not in front | works | works | works | works |

| Content | What happens |
|---|---|
| Short text; 4,000 lines | one paste, unchanged |
| A screenshot | attached, its path typed |
| One file dropped, with spaces, quotes and other scripts in its name | attached, its path typed |
| Several files dropped; files of one name copied in a file manager | each attached, no one overwritten, all paths typed |
| A picture copied out of a web page | its text is pasted, the picture is offered |
| A folder | refused with a message, nothing typed |

On Windows the same table passed for all four hosts (WSL: `file-table-wsl.spec.ts`).

**Other windows**

| Window | This computer | SSH host | Host behind another | WSL | Test |
|---|---|---|---|---|---|
| Chat (`/acp`): files dropped, pasted, chosen | works | works | not checked | not checked | `chat-attach` |
| Questions: files dropped, pasted, chosen | works | works | not checked | not checked | `question-attach` |
| Questions on the phone | works | not checked | not checked | not checked | `question-attach` |

A pane that is not in front can be too small to draw its terminal or chat. It then shows the screen as text, or a last line. A file let
go there goes to the program or the chat it shows, on this computer (`file-table`; the chat on Linux only).

A file dropped on a console whose prompt runs on another machine goes to that machine (`file-table`, an SSH host).

Files and folders dropped on a listing, and a folder dropped on a console, arrive whole, empty folders too, on this computer and on an
SSH host (`drop-upload`).

A file let go beside every pane (sidebar, status bar) is refused, and the window stays (`file-table`).

**Not checked:**

- Real agents: a program that records its input stands in for them in a terminal, and a mock agent in the chats.
- A drag from the system's file manager into the real window. The tests drag inside a browser.

## 11. Files on new work

The Add work form takes files that are dropped, pasted or chosen. Files alone are enough: the first one's name is then the title, and
the agent is told that its task is in them.

They are uploaded at once to the host that gets the item, or to this computer while no host is chosen, with `for: "backlog:add"`. Only
`backlog.add {files: [{uploadId}]}` takes such an upload. When another host is chosen, the uploads are given up on the first and sent to
the second. Closing the form keeps the files; a reload of the page loses them, so the phone holds its updates back while there are some.

The session server moves the files to `backlog-files/<item id>/` beside `backlog.db` before it adds the item, and makes them uploads again
when the item is refused. There they stay for as long as the item is listed. If an agent was started for it, they stay 30 days longer:
that agent may still run, or be resumed. The item says `files: [{name, path, bytes, type}]`.

- **The agent** gets the list of section 2 after its task.
- **The planner** gets text files as text, before the files that the task names, and up to 8 pictures (png, jpg, gif, webp; 10 MB each) to
  look at. They are copies in a folder of their own, removed when the plan is written. Other files are named to it as left out.
- **Another host**: before the item is held back, the window reads its files from the one host in slices and uploads them to the other
  (`backlog.files`, `file.serve`, `paste.file*`). When one does not arrive, nothing has changed. An older window does not know of the files, so the session
  server lets it move no item that has some (`has-files`).
- **An older session server** does not say `takesFiles` (`backlog.list`, `backlog.fit`). The form attaches nothing for that host, and an
  item with files is not moved to it.
- **A phone** needs **Transfer files** as well as **Start agents**.
