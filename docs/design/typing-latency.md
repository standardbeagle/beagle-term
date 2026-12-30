# Typing that feels immediate

What BeagleTerm aims for when someone types in a terminal, why, and how it gets there. Written 29 December 2026.

## Target

From the key's movement to the letter on the screen: **median at most 100 ms, 95 of 100 letters within 150 ms**, on every link and also
with busy terminals beside the one typed in.

This is our reading of the evidence below, not a published threshold: nobody has measured one for typing yet.

The keyboard and the screen use part of it. We count 45 ms for them: about 30 ms from the key to the computer
([measured: 15 to 60 ms, by keyboard](https://danluu.com/keyboard-latency/)), about 8 ms waiting for a 60 Hz screen, the rest for the
system. That leaves BeagleTerm, from the key event to the letter drawn:

| | Median | 95 of 100 |
|---|---|---|
| Whole way | 100 ms | 150 ms |
| **BeagleTerm's part** | **50 ms** | **100 ms** |

### Which links can reach it

A letter that waits for the host's echo takes at least one round trip.

| Round trip | By real echo | What it takes |
|---|---|---|
| 5 ms | Yes | The echo must not queue behind other terminals' output. |
| 50 ms | Not the median | The round trip alone uses it up. Prediction, or a real echo at the limit. |
| 150 ms, 300 ms | No | Prediction only: the window draws the letter before the host has answered. |

Prediction covers letters whose effect is known. An arrow key, Enter, the first letter where the program has not shown yet that it echoes,
and commands in a full-screen program wait for the host whatever we do. On the two slow links the 95 of 100 therefore depends on what is
typed, and may be missed.

## Evidence

- **Schmid and others, 2023**, [Effects of Text Input Latency on Performance and Task Load](https://epub.uni-regensburg.de/55007/1/text-input-latency.pdf)
  (MUM '23). 31 people, 19 to 33 years old, mostly students of computer science, on a physical keyboard, 20 ms against 200 ms from key to
  screen. At 200 ms copying a text was not measurably slower (291 against 303 ms a character, p = 0.086) but took more effort and was more
  frustrating; correcting a text was slower and worse on every scale. It names no threshold and says that finding one is still to be done.
  So 200 ms is too much.
- **Dabrowski and Munson, 2001**, [Is 100 Milliseconds Too Fast?](https://dl.acm.org/doi/10.1145/634067.634255) (CHI '01): people did not
  notice about 150 ms with a keyboard, 195 ms with a mouse. We could read only an excerpt, not the number of people or the exact task.
- **Tolia and others, 2006**, [Quantifying Interactive User Experience on Thin Clients](https://www.pdl.cmu.edu/ftp/associated/tolia06-ieee.pdf)
  (IEEE Computer): below 150 ms is "crisp", 150 ms to 1 s "noticeable to annoying". The bands come from earlier work on interaction in
  general, not on typing.
- **Ink & Switch, 2018**, [Slow Software](https://inkandswitch.com/slow-software/): knows of no study of the smallest noticeable delay while
  typing, and estimates that many people notice about 100 ms.
- **Winstein and Balakrishnan, 2012**, [Mosh](https://mosh.org/mosh-paper.pdf) (USENIX ATC): in 40 hours of six people's typing, about 70 of
  100 keys could be shown at once and 0.9 of 100 predictions were wrong. On a mobile link the median fell from 503 ms to 5 ms.

150 ms is where two sources put the edge of noticing, so it is the bound for nearly every letter. 100 ms leaves room below it for people
who notice sooner.

## How

Each step works alone, with an older host or an older window too.

### 1. Less to send: compressed output

Terminal output from SSH hosts is compressed by BeagleTerm. The window asks for it in its `health` request (`outputCodec: "br"`); an older
session server does not know the field and goes on sending plain output, and an older window never asks. The form of the lines is described
in `CompressedOutput.cs`, the life of a stream in [the state model](../states/output-compression.md).

Each terminal has a stream of its own. The size of compressed data can say something about its content (as in the CRIME attack on
encrypted web traffic): someone who watches the encrypted link, and who can also place text in the same terminal, could in theory test
guesses about what else is shown there. One terminal's text never changes the size of another's. Two switches turn it off:

- in the window, Settings > Shell > Compress output from SSH hosts, from a host's next connection;
- on a host, `compress-output "off"` in its `server.kdl`, at once and for every window ([live settings](live-settings.md)).

WSL and local terminals are not compressed: their output never leaves the computer.

What it saves and costs with Brotli's quality 4 and 256 KB remembered, measured by `CompressedOutputCostProbe` on generated output:

| Output | Sent, of the plain notifications | CPU time for each MB of output |
|---|---|---|
| Plain text, 4 KB at a time | 14 % | 12 ms |
| Coloured text, 4 KB at a time | 13 % | 10 ms |
| Full-screen redraws, 4 KB at a time | 29 % | 18 ms |
| The same three, 256 bytes at a time | 21 to 34 % | 49 to 59 ms |

A line of 4 KB takes about 0.1 ms to compress and read again. 32 streams took about 13 MB. Quality 5 sends 2 percentage points less for up to
twice the CPU time; remembering 1 MB sends no less and takes about four times the memory.

### 2. The terminal typed in goes first

`OutputTurns` and `LinkWindow` in the session server, one of each per connection. The terminal the user typed in last writes its
answer to a key at once, up to 16 KB for each key, and so do replies and notifications. All other output takes turns, one piece for each
terminal, and only while the link has room: what it carried
lately times its shortest round trip, plus 15 ms, and never less than 16 KB. A terminal that has no turn is not read, so its program waits
instead of losing output. The limit for each key is there because a build started in the terminal typed in last would otherwise keep all others
waiting. A terminal whose reader is to end, for a live upgrade, waits for no turn.

What the link carries is learnt only from round trips in which it was full. A full round trip in which no queue stood shows that it carries
more, and the next may then have a quarter more on its way.

Once in 10 seconds the queue is let run empty, to measure the delay without it: otherwise a link that became slower would look longer, and
get a longer queue. On a link of 300 ms, the second in which this happens carries about half as much.

The window says what it has received (`$/received`). It offers that at its health request (`countReceived`), over SSH only, and begins when
the session server asks (`$/countReceived`), so an older window or an older session server works as before. A window that says nothing for
10 seconds while output waits is not waited for until it speaks again.

`TypingLatencyProbe` keeps it so: the real `OutputTurns` on a calculated link and a calculated clock, at 5, 50, 150 and 300 ms, with and
without 1 % loss. It has the same result on every machine.

Calculated there: key press to echo with four other terminals that never stop writing, on a link of 10 Mbit/s, in milliseconds.

| Round trip | Without turns, median | Median | 95th percentile | With 1 % loss, 95th percentile |
|---|---|---|---|---|
| 5 ms | 374 | 21 | 21 | 24 |
| 50 ms | 396 | 66 | 66 | 127 |
| 150 ms | 446 | 166 | 166 | 371 |
| 300 ms | 521 | 315 | 316 | 674 |

An echo cannot be quicker than the round trip, and a lost packet in front of it costs one more: past 50 ms, and with loss, the target needs
the next step.

### 3. Letters before the echo

On a link whose answers usually take 40 ms or more, the window draws each letter at the cursor as it is typed. It is the typing queue
(`typing-queue.ts`, `ahead`) that says which: it knows every key that is on its way, the session server tells it whether typing is shown and
where the next letter goes (`process.typed`: `shows`, `at`), and it already drew letters that were late. After an Enter, a Tab or an arrow
only a word said since then counts, so nothing typed behind it is drawn until then. Letters in front of such a key stay.

The word that a letter was shown comes just before the output with the letter, or a round trip before it when that was lost on the way. So
the queue keeps the last places the next letter went to and what was typed since each, and the window draws from the newest one its own
screen has reached (`typing-spot.ts`, `aheadSpot`). In a shell that is where the terminal's cursor stands; anything else that moved it ends
the drawing. Letters end at the edge of the row, since only the program knows how it goes on from there: the first letters of a new row
wait for it. So does all typing while a prompt on the right stands in the row before the first letter.

Nothing is drawn where the session server cannot say that typing is shown: while a program hides it, in full-screen programs, in a second
`ssh` or a `tmux` inside the terminal, and with an older session server. An agent's message box counts as shown once it has shown a letter.
The rule is the model `echo-prediction`.

Mosh hosts keep a rule of their own (`EchoPrediction`), since the session server cannot ask their programs.

A letter drawn ahead counts as on the screen in the window's own measurement (`input-latency.ts`), which writes to the debug log when p95 is
over 120 ms.

bash gives no sign that `stty -echo` was used at its own prompt until it leaves a letter out. There, the first letters show until the
session server has said so.

### Measured in the product

`perf-typing-latency.spec.ts`, 29 December 2026, all three steps together: from the key event until the letter is in its place on the screen,
looked at before each frame. bash on an SSH host behind a relay that makes the link slow (10 Mbit/s), with three terminals beside it that
never stop writing. 108 letters for each run, typed one every 120 ms, in milliseconds.

| Round trip | Loss | Runs | Median | 95th percentile | Slowest |
|---|---|---|---|---|---|
| 5 ms | none | 1 | 10 | 16 | 17 |
| 50 ms | none | 1 | 9 | 24 | 49 |
| 150 ms | none | 1 | 10 | 25 | 48 |
| 300 ms | none | 1 | 10 | 28 | 47 |
| 5 ms | 1 % | 1 | 10 | 18 | 29 |
| 50 ms | 1 % | 1 | 9 | 22 | 33 |
| 150 ms | 1 % | 3 | 9 to 10 | 16 to 19 | 34 |
| 300 ms | 1 % | 4 | 8 to 10 | 17 to 28 | 50 |

The target is met on all of them, for letters typed at a prompt that is on the screen. What this does not say:

- Letters typed right behind an Enter, before the prompt is back, wait for it: at least a round trip. So do the letters named above, as in
  full-screen programs.
- The relay delays what is lost by one round trip more, and does not send less afterwards as a real connection does.
- The keyboard and the screen are not in it. They are the 45 ms counted above.
